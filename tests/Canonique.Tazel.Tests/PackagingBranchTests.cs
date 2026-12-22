// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Text;
using LzmaNet;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.Packaging.Spdx;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// The branches of Canonique.Tazel.Packaging that <see cref="PackagingTests"/> leaves: the archives an unpack refuses,
/// malformed sums, manifests and SPDX references, and the checks of an identity.
/// </summary>
public sealed class PackagingBranchTests
{
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void AnArchiveWithAnExecutableKeepsItExecutable()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no executable bit");
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("tool.sh", "#!/bin/sh\n");
        var tool = Path.Combine(module.Root, "tool.sh");
        File.SetUnixFileMode(tool, File.GetUnixFileMode(tool) | UnixFileMode.UserExecute);
        var archive = Path.Combine(module.Root, "out", "p-1.0.0" + TazelPackageArchive.Extension);
        TazelPackageArchive.Write(module.Root, "p-1.0.0", archive, ["MODULE.csx", "tool.sh"]);
        var top = TazelPackageArchive.Unpack(archive, Path.Combine(module.Root, "unpacked"), "MODULE.csx");
        Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(Path.Combine(top, "tool.sh")) & UnixFileMode.UserExecute);
        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(Path.Combine(top, "MODULE.csx")) & UnixFileMode.UserExecute);
    }

    [Theory]
    [InlineData("/", "is not a path inside the archive")]
    [InlineData("/etc/passwd", "is not a path inside the archive")]
    [InlineData("p\\x", "is not a path inside the archive")]
    [InlineData("p/../x", "is not a path inside the archive")]
    [InlineData("p/./x", "is not a path inside the archive")]
    [InlineData("p//x", "is not a path inside the archive")]
    public void AnEntryOutsideTheArchiveIsRefused(string name, string why) =>
        Refused(why, new UstarTarEntry(TarEntryType.Directory, name));

    [Fact]
    public void EntriesBelowTwoTopDirectoriesAreRefused() =>
        Refused("is not below p/", Directory("p/"), Directory("q/"));

    [Fact]
    public void ALinkIsRefused() =>
        Refused("an archive holds only files", Directory("p/"),
            new UstarTarEntry(TarEntryType.SymbolicLink, "p/link") { LinkName = "/etc/passwd" });

    [Fact]
    public void AnEmptyArchiveIsRefused() => RefusedBytes("is empty", new byte[1024]);

    [Fact]
    public void AnArchiveWithoutItsRequiredFileIsRefused() => Refused("has no p/MODULE.csx", Directory("p/"));

    [Fact]
    public void AnArchiveOfTooManyEntriesIsRefused()
    {
        var entries = new List<TarEntry>();
        for (var i = 0; i <= TazelPackageArchive.MaxEntries; i++)
        {
            entries.Add(Directory("p/"));
        }

        Refused($"holds more than {TazelPackageArchive.MaxEntries} entries", [.. entries]);
    }

    [Fact]
    public void AnEntryLargerThanTheLimitIsRefusedBeforeItIsWritten()
    {
        // The header claims more bytes than the limit; none of them follow, since the unpack must stop at the header.
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            writer.WriteEntry(Directory("p/"));
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "p/huge") { DataStream = new MemoryStream([1]) });
        }

        var bytes = tar.ToArray();
        const int header = 512;
        var size = Convert.ToString(TazelPackageArchive.MaxUnpackedBytes + 1, 8).PadLeft(11, '0') + "\0";
        Encoding.ASCII.GetBytes(size).CopyTo(bytes, header + 124);
        Encoding.ASCII.GetBytes("        ").CopyTo(bytes, header + 148);
        var sum = 0;
        for (var i = header; i < header + 512; i++)
        {
            sum += bytes[i];
        }

        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(bytes, header + 148);
        RefusedBytes($"unpacks to more than {TazelPackageArchive.MaxUnpackedBytes} bytes", bytes.AsSpan(0, header + 512).ToArray());
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde  x.bin")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg  x.bin")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef_ x.bin")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef _x.bin")]
    public void ALineThatIsNotASumIsRefused(string line) =>
        Assert.Throws<TazelPackageException>(() => Sha256Sums.SumFor(line + "\n", "x.bin", "x.bin.sha256sums"));

    [Fact]
    public void ABinaryMarkedSumAndBlankLinesAreRead()
    {
        var sum = new string('a', 64);
        Assert.Equal(sum, Sha256Sums.SumFor($"\r\n  \n{sum} *x.bin\r\n", "x.bin", "x.bin.sha256sums"));
    }

    [Theory]
    [InlineData("null", "is empty")]
    [InlineData("""{"name":"g","version":"0.1.0","pluginApi":"0.2.0","entryAssembly":"G.dll"}""", "not names joined by dots")]
    [InlineData("""{"group":"com..example","name":"g","version":"0.1.0","pluginApi":"0.2.0","entryAssembly":"G.dll"}""", "not names joined by dots")]
    [InlineData("""{"group":"com.example","version":"0.1.0","pluginApi":"0.2.0","entryAssembly":"G.dll"}""", "is not a name")]
    [InlineData("""{"group":"com.example","name":"g h","version":"0.1.0","pluginApi":"0.2.0","entryAssembly":"G.dll"}""", "is not a name")]
    [InlineData("""{"group":"com.example","name":"g","pluginApi":"0.2.0","entryAssembly":"G.dll"}""", "is not a SemVer version")]
    [InlineData("""{"group":"com.example","name":"g","version":"0.1.0","entryAssembly":"G.dll"}""", "is not the version of a plugin API")]
    [InlineData("""{"group":"com.example","name":"g","version":"0.1.0","pluginApi":"x","entryAssembly":"G.dll"}""", "is not the version of a plugin API")]
    public void AManifestMissingAFieldSaysWhich(string json, string why)
    {
        var error = Assert.Throws<TazelPackageException>(() => TazelPluginManifest.Read(json, "p.tazel.tar.xz"));
        Assert.Contains(why, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIdentityChecksNullAndEmptyParts()
    {
        Assert.False(TazelPackageIdentity.IsName(null!));
        Assert.False(TazelPackageIdentity.IsGroup(null!));
        Assert.False(TazelPackageIdentity.IsGroup(""));
        Assert.False(TazelPackageIdentity.IsGroup("com..example"));
        Assert.False(TazelPackageIdentity.IsGroup("com.ex ample"));
        Assert.True(TazelPackageIdentity.IsGroup("com.ex_am-ple"));
        Assert.False(TazelPackageIdentity.IsSemVer(null!));
    }

    [Theory]
    [InlineData("MIT WITH a+b", "is no exception identifier")]
    [InlineData("Foo:LicenseRef-x", "is no license reference")]
    [InlineData("DocumentRef-:LicenseRef-x", "is no license reference")]
    [InlineData("DocumentRef-d:Foo", "is no license reference")]
    [InlineData("LicenseRef-", "is no license reference")]
    [InlineData("MI+T", "is no license identifier")]
    public void AMalformedReferenceSaysWhy(string text, string why)
    {
        var error = Assert.Throws<SpdxExpressionException>(() => SpdxExpressionParser.Parse(text));
        Assert.Contains(why, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheListFindsADeprecatedException()
    {
        var problems = SpdxLicenseList.Current.Check(SpdxExpressionParser.Parse("LGPL-2.1-only WITH Nokia-Qt-exception-1.1"));
        Assert.Equal([SpdxProblemKind.DeprecatedException], System.Linq.Enumerable.Select(problems, problem => problem.Kind));
    }

    private static UstarTarEntry Directory(string name) => new(TarEntryType.Directory, name);

    private static void Refused(string why, params TarEntry[] entries)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }

        RefusedBytes(why, tar.ToArray());
    }

    private static void RefusedBytes(string why, byte[] tar)
    {
        using var module = new TemporaryModule();
        var archive = Path.Combine(module.Root, "p" + TazelPackageArchive.Extension);
        using (var output = File.Create(archive))
        using (var xz = new XzCompressStream(output, new XzCompressOptions { Threads = 1 }, leaveOpen: false))
        {
            xz.Write(tar);
        }

        var destination = Path.Combine(module.Root, "unpacked");
        var error = Assert.Throws<TazelPackageException>(() => TazelPackageArchive.Unpack(archive, destination, "MODULE.csx"));
        Assert.Contains(why, error.Message, StringComparison.Ordinal);
        Assert.False(System.IO.Directory.Exists(destination));
    }
}

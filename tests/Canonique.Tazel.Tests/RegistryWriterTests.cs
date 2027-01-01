// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;
using Canonique.Tazel.Runtime;
using NuGet.Versioning;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Adding versions to a registry that is a directory (#216).</summary>
[Collection("environment")]
public sealed class RegistryWriterTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-writer-").FullName;
    private readonly EnvironmentVariable _home;
    private readonly string _registry;

    public RegistryWriterTests()
    {
        _home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));
        _registry = Directory.CreateDirectory(Path.Combine(_root, "registry")).FullName;
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private RegistryWriter Writer => new("ours", _registry);

    private string Package => Path.Combine(_registry, "com.example", "json");

    public void Dispose()
    {
        _home.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task WhatIsAddedIsReadBackAndTheVersionsAreInOrder()
    {
        await AddAsync("1.10.0");
        await AddAsync("1.9.0");
        await AddAsync("1.10.0-rc.1");

        using var client = Client();
        var (index, text) = (await client.IndexAsync("com.example", "json", Cancel))!.Value;
        Assert.Equal(["1.9.0", "1.10.0-rc.1", "1.10.0"], index.Versions.Select(entry => entry.Version));
        Assert.All(index.Versions, entry => Assert.Equal((Now, false), (entry.Pushed, entry.Yanked)));
        Assert.Contains("https://schemas.tazel.net/registry/2026/12/index.json", text, StringComparison.Ordinal);

        var (manifest, path, _) = (await client.ManifestAsync("com.example", "json", NuGetVersion.Parse("1.9.0"), Cancel))!.Value;
        Assert.Equal("com.example/json/versions/1.9.0/manifest.json", path);
        var copy = Path.Combine(_root, "copy");
        await client.CopyAsync(path, RegistryClient.ArchiveOf(manifest), copy, null, Cancel);
        Assert.Equal("archive of 1.9.0", await File.ReadAllTextAsync(copy, Cancel));
        Assert.Equal(["manifest.json", ArchiveOf("1.9.0")],
            Directory.GetFileSystemEntries(Path.Combine(Package, "versions", "1.9.0")).Select(Path.GetFileName).Order(StringComparer.Ordinal).Reverse());
        AssertNothingIsLeft();
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.0")]
    public async Task AVersionThatIsThereNeverChanges(string again)
    {
        await AddAsync("1.0.0");
        var before = await File.ReadAllTextAsync(Path.Combine(Package, "index.json"), Cancel);

        var error = await Assert.ThrowsAsync<ProjectException>(() => Writer.RefuseTakenAsync("com.example", "json", NuGetVersion.Parse(again), Cancel));
        Assert.Contains("com.example:json 1.0.0 already", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ProjectException>(() => AddAsync("1.0.0", "something else"));

        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(Package, "index.json"), Cancel));
        Assert.Equal("archive of 1.0.0", await File.ReadAllTextAsync(Path.Combine(Package, "versions", "1.0.0", ArchiveOf("1.0.0")), Cancel));
        await Writer.RefuseTakenAsync("com.example", "json", NuGetVersion.Parse("1.0.1"), Cancel);
        await Writer.RefuseTakenAsync("com.example", "other", NuGetVersion.Parse("1.0.0"), Cancel);
    }

    [Fact]
    public async Task APushThatBreaksOffShowsNothingAndTheNextOneWorks()
    {
        // The archive is not what the manifest says any more.
        var (manifest, files) = Describe("1.0.0", "archive of 1.0.0");
        await File.WriteAllTextAsync(files.Values.Single(), "changed", Cancel);
        var error = await Assert.ThrowsAsync<ProjectException>(() => Writer.AddAsync(manifest, files, Now, Cancel));
        Assert.Contains("changed while it was copied", error.Message, StringComparison.Ordinal);
        using var client = Client();
        Assert.Null(await client.IndexAsync("com.example", "json", Cancel));
        AssertNothingIsLeft();

        // One that ended between its files and the index.
        var left = Directory.CreateDirectory(Path.Combine(Package, "versions", "1.0.0")).FullName;
        await File.WriteAllTextAsync(Path.Combine(left, "half"), "", Cancel);
        await AddAsync("1.0.0");
        Assert.False(File.Exists(Path.Combine(left, "half")));
        Assert.Equal("1.0.0", Assert.Single((await client.IndexAsync("com.example", "json", Cancel))!.Value.Index.Versions).Version);
    }

    [Fact]
    public async Task AVersionIsMarkedAndUnmarkedAndItsFilesStay()
    {
        await AddAsync("1.0.0");
        await AddAsync("1.1.0");
        Task<bool> YankAsync(string version, string? reason) => Writer.YankAsync("com.example", "json", NuGetVersion.Parse(version), reason, Now, Cancel);
        async Task<RegistryIndexVersion> ReadAsync()
        {
            using var client = Client();
            return (await client.IndexAsync("com.example", "json", Cancel))!.Value.Index.Versions[1];
        }

        Assert.True(await YankAsync("1.1.0", "crashes"));
        Assert.False(await YankAsync("1.1", "crashes"));
        var marked = await ReadAsync();
        Assert.Equal(("1.1.0", true, Now, "crashes"), (marked.Version, marked.Yanked, marked.YankedAt, marked.YankReason));
        Assert.True(await YankAsync("1.1.0", "crashes on start"));
        Assert.True(File.Exists(Path.Combine(Package, "versions", "1.1.0", ArchiveOf("1.1.0"))));
        await Assert.ThrowsAsync<ProjectException>(() => AddAsync("1.1.0"));

        Assert.True(await YankAsync("1.1.0", null));
        Assert.False(await YankAsync("1.1.0", null));
        var plain = await ReadAsync();
        Assert.Equal((false, null, null), (plain.Yanked, plain.YankedAt, plain.YankReason));

        Assert.EndsWith("has no com.example:json 2.0.0; it has 1.0.0, 1.1.0", (await Assert.ThrowsAsync<ProjectException>(() => YankAsync("2.0.0", "x"))).Message, StringComparison.Ordinal);
        Assert.EndsWith("has no com.example:other 1.0.0", (await Assert.ThrowsAsync<ProjectException>(
            () => Writer.YankAsync("com.example", "other", NuGetVersion.Parse("1.0.0"), "x", Now, Cancel))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoPushesAtOnceBothCount()
    {
        string[] versions = [.. Enumerable.Range(0, 8).Select(minor => $"1.{minor}.0")];
        await Task.WhenAll(versions.Select(version => Task.Run(() => AddAsync(version), Cancel)));

        using var client = Client();
        Assert.Equal(versions, (await client.IndexAsync("com.example", "json", Cancel))!.Value.Index.Versions.Select(entry => entry.Version));
    }

    [Fact]
    public async Task WhatIsNoRegistryOrNoManifestIsRefused()
    {
        var nowhere = new RegistryWriter("ours", Path.Combine(_root, "nowhere"));
        var (manifest, files) = Describe("1.0.0", "a");
        Assert.Contains("there is no directory", (await Assert.ThrowsAsync<ProjectException>(() => nowhere.AddAsync(manifest, files, Now, Cancel))).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "nowhere")));

        await Assert.ThrowsAsync<ProjectException>(() => Writer.AddAsync(manifest with { Authors = [] }, files, Now, Cancel));
        await Assert.ThrowsAsync<ProjectException>(() => Writer.AddAsync(manifest with { Kind = "plugin", PluginApi = "[1.0.0,)" }, files, Now, Cancel));
        Assert.Empty(Directory.GetFileSystemEntries(_registry));
    }

    [Fact]
    public async Task ALockIsWaitedForAndThenGivenUp()
    {
        var file = Path.Combine(_root, "a");
        await using (await PathLock.TakeAsync(file, TimeSpan.Zero, Cancel))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => PathLock.TakeAsync(file, TimeSpan.FromMilliseconds(200), Cancel));
        }

        await (await PathLock.TakeAsync(file, TimeSpan.Zero, Cancel)).DisposeAsync();
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => PathLock.TakeAsync(Path.Combine(_root, "none", "a"), TimeSpan.FromMinutes(5), Cancel));
    }

    [Theory]
    [InlineData("com.example")]
    [InlineData("com.example/json")]
    [InlineData("com.example/json/versions")]
    [InlineData("com.example/json/versions/1.0.0")]
    public async Task NothingIsWrittenThroughALink(string link)
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "kept"), "", Cancel);
        var path = Path.Combine(_registry, link);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            Directory.CreateSymbolicLink(path, elsewhere);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this user may not make symbolic links");
        }

        Assert.Contains("is a symbolic link", (await Assert.ThrowsAsync<ProjectException>(() => AddAsync("1.0.0"))).Message, StringComparison.Ordinal);
        Assert.Equal(["kept"], Directory.GetFileSystemEntries(elsewhere).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("a.o", "7F454C46", true)]
    [InlineData("a", "CFFAEDFE", true)]
    [InlineData("a.dylib", "CAFEBABE", true)]
    [InlineData("a.lib", "213C617263683E0A", true)]
    [InlineData("a.a", "213C7468696E3E0A", true)]
    [InlineData("a.exe", "4D5A9000", true)]
    [InlineData("a.obj", "6486", true)]
    [InlineData("a.obj", "4C01", true)]
    [InlineData("a.obj", "64AA", true)]
    [InlineData("a.OBJ", "0000FFFF", true)]
    [InlineData("a.txt", "4D5A9000", false)]
    [InlineData("a.txt", "6486", false)]
    [InlineData("a.o", "", false)]
    public void WhatACompilerWroteIsToldByItsFirstBytes(string file, string bytes, bool compiled)
    {
        File.WriteAllBytes(Path.Combine(_root, file), Convert.FromHexString(bytes));
        Assert.Equal(compiled, ModuleArchive.Compiled(_root, [file]).Count == 1);
    }

    private RegistryClient Client() => new("ours", new Uri(_registry), new DirectoryRegistryFiles("ours", _registry));

    private Task AddAsync(string version, string? content = null)
    {
        var (manifest, files) = Describe(version, content ?? $"archive of {version}");
        return Writer.AddAsync(manifest, files, Now, Cancel);
    }

    private (RegistryManifest Manifest, IReadOnlyDictionary<string, string> Files) Describe(string version, string content)
    {
        var source = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        File.WriteAllText(source, content);
        var name = ArchiveOf(version);
        return (new RegistryManifest(
            RegistryProtocolConstants.ManifestSchema, 1, RegistryProtocolConstants.ModuleKind, "com.example", "json", version, "A module.", "MIT", ["Jane Doe"],
            null, null, null, [new RegistryDependency("com.example", "base", "1.0.0")],
            [new RegistryFileEntry("archive", name, new FileInfo(source).Length, Sha256Sums.Sha256(source))]),
            new Dictionary<string, string>(StringComparer.Ordinal) { [name] = source });
    }

    private static string ArchiveOf(string version) => $"com.example.json-{version}.tazel.tar.xz";

    private void AssertNothingIsLeft() =>
        Assert.DoesNotContain(Directory.GetFileSystemEntries(_registry, "*", SearchOption.AllDirectories), entry => entry.EndsWith(".partial", StringComparison.Ordinal));
}

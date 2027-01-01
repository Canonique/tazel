// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Dsl.Registries;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel push</c> into a registry that is a directory (#216).</summary>
[Collection("environment")]
public sealed class PushCommandTests : IDisposable
{
    private const string Version = "1.2.0";

    private readonly TemporaryModule _module = new();
    private readonly EnvironmentVariable _home;

    public PushCommandTests()
    {
        _home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_module.Root, "home"));
        Directory.CreateDirectory(Path.Combine(_module.Root, "registry"));
        _module.Write("json/MODULE.csx", $$"""
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() {
                Group = "com.example", Name = "json", Version = "{{Version}}", Description = "Reads JSON.", Authors = ["Jane Doe"],
                License = "EF-Silicon-1.0", LicenseFile = "LICENSE", GitRepository = "https://example.com/json.git",
                Compatibility = TazelVersion.AtLeast(0, 8),
            });
            moduleArchive = ModuleArchive.Define(new() { Push = true, Exclude = ["notes.txt"] });
            """);
        _module.Write("json/README.md", "");
        _module.Write("json/LICENSE", "");
        _module.Write("json/notes.txt", "");
        _module.Write("json/tazel_registries.txt", "[ours]\nMirror=../registry\nPriority=50\n\n[far]\nMirror=https://registry.example.com\nPriority=90\nGroups=com.far.*\n");
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Pushed => Path.Combine(_module.Root, "registry", "com.example", "json");

    private string VersionFile(string extension) => Path.Combine(Pushed, "versions", Version, $"com.example.json-{Version}.tazel.tar.xz{extension}");

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_module.Root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        _home.Dispose();
        _module.Dispose();
    }

    private async Task<string> RunAsync(int expected, params string[] arguments)
    {
        var (status, output) = await _module.TazelAsync("json", arguments);
        Assert.True(status == expected, output);
        return output;
    }

    [Fact]
    public async Task AModuleThatIsPushedCanBeUsedByAnother()
    {
        await RunAsync(0, "mod", "resolve");
        var dry = await RunAsync(0, "push", "--registry", "ours", "--noverify", "--dry-run");
        Assert.Contains("nothing was written (--dry-run)", dry, StringComparison.Ordinal);
        Assert.Contains("neither built nor tested", dry, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Pushed));

        var said = await RunAsync(0, "push", "--registry", "ours", "--noverify");
        Assert.Contains($"pushing com.example:json {Version} to the registry ours, {Path.Combine(_module.Root, "registry")}", said, StringComparison.Ordinal);
        Assert.Contains($"pushed com.example:json {Version} to the registry ours", said, StringComparison.Ordinal);
        Assert.Contains("already", await RunAsync(1, "push", "--registry", "ours", "--noverify"), StringComparison.Ordinal);

        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Pushed, "versions", Version, "manifest.json"), Cancel));
        string? Text(string name) => manifest.RootElement.GetProperty(name).GetString();
        Assert.Equal(("EF-Silicon-1.0", "LICENSE", "[0.8.0, )", "Reads JSON."), (Text("license"), Text("licenseFile"), Text("tazel"), Text("description")));
        Assert.Equal(["archive", "sbom"], manifest.RootElement.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("role").GetString()));

        using var sbom = JsonDocument.Parse(await File.ReadAllTextAsync(VersionFile(".cdx.json"), Cancel));
        var component = sbom.RootElement.GetProperty("metadata").GetProperty("component");
        Assert.Equal("EF-Silicon-1.0", component.GetProperty("licenses")[0].GetProperty("license").GetProperty("name").GetString());
        Assert.Equal(Sha256Sums.Sha256(VersionFile("")), component.GetProperty("hashes")[0].GetProperty("content").GetString());
        Assert.Equal("vcs", Assert.Single(component.GetProperty("externalReferences").EnumerateArray()).GetProperty("type").GetString());

        _module.Write("json/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\n");
        // Another module takes it from there, and its push names it. The registry owns the group, so it needs no --registry,
        // and the unpacked archive finds it although its address counts from the module.
        _module.Write("json/tazel_registries.txt", "[ours]\nMirror=../registry\nPriority=50\nGroups=com.example\n");
        var unpacked = Archive.ModuleArchive.Unpack(VersionFile(""), Path.Combine(_module.Root, "unpacked"));
        Assert.Equal(["LICENSE", "LOCK.sqlite3", "MODULE.csx", "README.md", "tazel_registries.txt"],
            Directory.GetFiles(unpacked).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        _module.Write("json/MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "app", Version = "0.1.0", Description = "An app.", Authors = ["Jane Doe"], License = "MIT" });
            dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "json", Version = "1.2.*" }));
            moduleArchive = ModuleArchive.Define(new() { Push = true });
            """);
        Assert.Contains("LOCK.sqlite3 does not fit MODULE.csx", await RunAsync(1, "push", "--registry", "ours", "--noverify"), StringComparison.Ordinal);
        await RunAsync(0, "mod", "resolve");
        await RunAsync(0, "push");
        var app = Path.Combine(_module.Root, "registry", "com.example", "app");
        Assert.Contains("\"1.2.*\"", await File.ReadAllTextAsync(Path.Combine(app, "index.json"), Cancel), StringComparison.Ordinal);
        Assert.Contains("com.example:json@1.2.*", await File.ReadAllTextAsync(Directory.GetFiles(app, "*.cdx.json", SearchOption.AllDirectories).Single(), Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheArchiveIsBuiltAndTestedByItself()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null, "no C compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null, "no MSVC environment");
        _module.Write("json/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Test("json_test", new() { Sources = ["json_test.c"] });
            """);
        _module.Write("json/json_test.c", "#include \"notes.txt\"\nint main(void) { return 0; }\n");
        await RunAsync(0, "mod", "resolve");
        await RunAsync(0, "build", "//...");

        // It builds here, and the file it needs is left out of the archive.
        Assert.Contains("the archive does not build and pass its tests by itself", await RunAsync(1, "push", "--registry", "ours"), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Pushed));

        _module.Write("json/json_test.c", "int main(void) { return 1; }\n");
        Assert.NotEqual(0, (await _module.TazelAsync("json", "push", "--registry", "ours")).Status);
        Assert.False(Directory.Exists(Pushed));

        _module.Write("json/json_test.c", "int main(void) { return 0; }\n");
        await RunAsync(0, "push", "--registry", "ours");
        Assert.True(File.Exists(VersionFile("")));
    }

    [Fact]
    public async Task WhatIsNotReadyIsNotPushed()
    {
        // No lockfile yet.
        Assert.Contains("LOCK.sqlite3 is missing", await RunAsync(1, "push", "--registry", "ours"), StringComparison.Ordinal);
        await RunAsync(0, "mod", "resolve");

        // The registry with the highest priority is on the web.
        Assert.Contains("the registry far at https://registry.example.com/ can only be read", await RunAsync(1, "push"), StringComparison.Ordinal);
        Assert.Contains("pass --registry with ours", await RunAsync(1, "push", "--registry", "far"), StringComparison.Ordinal);

        _module.Write("json/old.o", "\u007fELF and more");
        Assert.Contains("these files are compiled", await RunAsync(1, "push", "--registry", "ours", "--noverify"), StringComparison.Ordinal);
        Assert.Contains("  - old.o", await RunAsync(1, "package"), StringComparison.Ordinal);
        File.Delete(Path.Combine(_module.Root, "json", "old.o"));
        await RunAsync(0, "package");
        Assert.False(Directory.Exists(Pushed));
    }

    [Fact]
    public async Task OnlyWhatIsCommittedIsPushed()
    {
        Assert.SkipWhen(Host.Which("git") is null, "there is no git here");
        await RunAsync(0, "mod", "resolve");
        void Git(params string[] arguments) =>
            Assert.Equal(0, Processes.RunAttached([Host.Which("git")!, .. arguments], Path.Combine(_module.Root, "json"), Processes.Inherited()));
        Git("init", "--quiet");
        Git("add", ".");
        Git("-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "one");
        for (var file = 0; file < 12; file++)
        {
            _module.Write($"json/new{file:00}.c", "");
        }

        var refused = await RunAsync(1, "push", "--registry", "ours", "--noverify");
        Assert.Contains("  - new09.c", refused, StringComparison.Ordinal);
        Assert.Contains("  and 2 more", refused, StringComparison.Ordinal);
        Assert.Contains("--allow-dirty", await RunAsync(1, "package"), StringComparison.Ordinal);
        await RunAsync(0, "package", "--allow-dirty");
        await RunAsync(0, "push", "--registry", "ours", "--noverify", "--allow-dirty");
        Assert.DoesNotContain("commit ", await File.ReadAllTextAsync(VersionFile(".cdx.json"), Cancel), StringComparison.Ordinal);

        Directory.Delete(Pushed, recursive: true);
        foreach (var file in Directory.GetFiles(Path.Combine(_module.Root, "json"), "new*.c"))
        {
            File.Delete(file);
        }

        await RunAsync(0, "push", "--registry", "ours", "--noverify");
        Assert.Matches("commit [0-9a-f]{40}", await File.ReadAllTextAsync(VersionFile(".cdx.json"), Cancel));
    }

    [Fact]
    public void AVersionOfTazelIsWrittenAsARange() => Assert.Equal(
        ["[1.2.0]", "[1.2.0, )", "(1.2.0, )", "(, 1.2.0]", "(, 1.2.0)", "[1.2.0, 2.0.0]"],
        new[]
        {
            TazelVersion.Exactly(1, 2), TazelVersion.AtLeast(1, 2), TazelVersion.GreaterThan(1, 2), TazelVersion.AtMost(1, 2), TazelVersion.LessThan(1, 2),
            TazelVersion.Between(1, 2, 2, 0),
        }.Select(Commands.RangeOf));

    [Fact]
    public void RegistriesAreWrittenSoThatTheyMeanTheSameElsewhere()
    {
        _module.Write("json/near.list", "../registry\nhttps://registry.example.com\n");
        _module.Write("json/tazel_registries.txt", """
            [near]
            MirrorList=near.list
            Priority=70
            Groups=com.near.*
            Groups=com.example

            [here]
            Mirror=../registry
            Priority=60
            Enabled=False

            [portal-registry]
            Enabled=False
            """);
        var entries = TazelRegistriesFile.Load(Path.Combine(_module.Root, "json")).Entries;

        var copies = TazelRegistriesFile.Parse(TazelRegistriesFile.Render(entries, _module.Root), Path.Combine(_module.Root, "home", "tazel_registries.txt"));

        Assert.Equal(
            entries.Select(entry => (entry.Name, entry.Priority, entry.Enabled, string.Join(' ', entry.Mirrors), string.Join(' ', entry.Groups))),
            copies.Select(entry => (entry.Name, entry.Priority, entry.Enabled, string.Join(' ', entry.Mirrors), string.Join(' ', entry.Groups))));
    }
}

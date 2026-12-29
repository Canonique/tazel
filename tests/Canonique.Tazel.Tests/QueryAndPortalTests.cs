// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Label;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class QueryTests
{
    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        var core = CC.StaticLibrary("core", new() { Sources = ["core.c"], Visibility = Visibility.Module });
        var util = CC.StaticLibrary("util", new() { Sources = ["util.c"], Depends = ["//:core"], Visibility = Visibility.Module });
        CC.Executable("app", new() { Sources = ["main.c"], Depends = ["//:util"] });
        CC.Test("util_test", new() { Sources = ["test.c"], Depends = ["//:util"] });
        ObjectiveC.StaticLibrary("mac", new());
        """;

    private static TemporaryModule Module() => new TemporaryModule()
        .Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build)
        .Write("core.c", "").Write("util.c", "").Write("main.c", "").Write("test.c", "");

    [Theory]
    [InlineData("deps(//:app)", "//:app //:core //:util")]
    [InlineData("deps(//:app, 1)", "//:app //:util")]
    [InlineData("rdeps(//..., //:core)", "//:app //:core //:util //:util_test")]
    [InlineData("rdeps(//..., //:core, 1)", "//:core //:util")]
    [InlineData("kind(Test, //...)", "//:util_test")]
    [InlineData("tests(//...)", "//:util_test")]
    [InlineData("//... - tests(//...) - //:mac", "//:app //:core //:util")]
    [InlineData("deps(//:app) ^ deps(//:util_test)", "//:core //:util")]
    [InlineData("(//:app union //:core) except //:app", "//:core")]
    [InlineData(":app", "//:app")]
    [InlineData("//:core + //:app", "//:app //:core")]
    [InlineData("deps(//:app) intersect (//:util + //:util_test)", "//:util")]
    public async Task QueriesTheTargetGraph(string expression, string expected)
    {
        using var module = Module();
        var workspace = await module.LoadAsync();
        var found = new Query(workspace, PackageId.Root).Evaluate(expression);
        Assert.Equal(expected, string.Join(' ', found.Select(target => target.Label.ToString())));
    }

    [Theory]
    [InlineData("deps(//:app", "ends where it needs ')'")]
    [InlineData("//:nope", "//:nope is not a target")]
    [InlineData("//:app //:core", "has '//:core' where it should end")]
    [InlineData("deps(//:app, x)", "'x' is not a depth")]
    [InlineData("  ", "the query is empty")]
    [InlineData("(//:app //:core)", "has '//:core' where it needs ')'")]
    [InlineData("//:app +", "ends where it needs more")]
    [InlineData("//:a:b", "//:a:b")]
    public async Task SaysWhatIsWrongWithAQuery(string expression, string message)
    {
        using var module = Module();
        var workspace = await module.LoadAsync();
        var error = Assert.Throws<Project.ProjectException>(() => new Query(workspace, PackageId.Root).Evaluate(expression));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CQueryLeavesOutWhatDoesNotBuildAndAQueryPrintsActions()
    {
        using var module = Module();
        var (status, output) = await module.TazelAsync(".", "cquery", "//...", "--platform", "linux-amd64", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("//:app (linux-amd64-debug)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("//:mac", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "query", "//...", "--output", "labelkind", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("ObjectiveC.StaticLibrary //:mac", output, StringComparison.Ordinal);

        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("zig") is null, "no C compiler");
        (status, output) = await module.TazelAsync(".", "aquery", "//:util", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("action 'Compiling //:util util.c'", output, StringComparison.Ordinal);
        Assert.Contains("action 'Archiving //:util'", output, StringComparison.Ordinal);
        Assert.DoesNotContain("//:core core.c", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryObjectiveCKindAndEveryPlatformTransitionReachTheGraph()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("table", new() { Sources = ["table.c"] });
                CC.StaticLibrary("image", new() { Sources = ["image.c"] });
                CC.StaticLibrary("probe", new() { Sources = ["probe.c"] });
                CC.StaticLibrary("trace", new() { Sources = ["trace.c"] });
                var board = Platform.LinuxAarch64;
                CC.StaticLibrary("app", new()
                {
                    Sources = [Build.Arch == Arch.Arm64 && Build.OS == OS.Linux && Build.Abi == Abi.Gnu ? "arm.c" : "other.c"],
                    Depends =
                    [
                        OnPlatform("//:table", "linux-aarch64", BuildMode.Release), OnPlatform("//:image", board),
                        OnPlatform("//:probe", board, BuildMode.Release), Exec("//:trace", BuildMode.Release),
                    ],
                });
                ObjectiveC.SharedLibrary("shared", new());
                ObjectiveC.Executable("tool", new());
                ObjectiveC.Test("tool_test", new());
                """)
            .Write("table.c", "").Write("image.c", "").Write("probe.c", "").Write("trace.c", "").Write("arm.c", "");

        var (status, output) = await module.TazelAsync(".", "query", "//...", "--output", "labelkind", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("ObjectiveC.SharedLibrary //:shared", output, StringComparison.Ordinal);
        Assert.Contains("ObjectiveC.Executable //:tool", output, StringComparison.Ordinal);
        Assert.Contains("ObjectiveC.Test //:tool_test", output, StringComparison.Ordinal);

        var app = (await module.LoadAsync()).Targets.Values.Single(target => target.Label.ToString() == "//:app");
        Assert.Equal(
            "//:table platform:linux-aarch64:release, //:image platform:linux-aarch64, //:probe platform:linux-aarch64:release, //:trace exec:release",
            string.Join(", ", app.DependencyEdges.Select(edge => $"{edge.Target.Label} {edge.Transition}")));
    }
}

public sealed class HelpTests
{
    [Fact]
    public void EveryCommandHasShortAndLongHelp()
    {
        foreach (var command in CommandLine.Commands)
        {
            var brief = Help.Text(command);
            var full = Help.Text(command, @long: true);
            Assert.Contains($"tazel help {command} --long", brief, StringComparison.Ordinal);
            Assert.True(full.Length > brief.Length, command);
        }

        Assert.Contains("Exit status", Help.Text(null, @long: true), StringComparison.Ordinal);
        Assert.DoesNotContain("Exit status", Help.Text(null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "help" }, null, false)]
    [InlineData(new[] { "help", "--long" }, null, true)]
    [InlineData(new[] { "help", "query" }, "query", false)]
    [InlineData(new[] { "help", "query", "--long" }, "query", true)]
    public void ReadsHelpAndLong(string[] arguments, string? topic, bool @long)
    {
        var help = Assert.IsType<HelpCommand>(CommandLine.Parse(arguments));
        Assert.Equal(topic, help.Topic);
        Assert.Equal(@long, help.Long);
    }
}

public sealed class PortalCommandLineTests
{
    [Fact]
    public void FetchTakesTargetPatterns()
    {
        Assert.Empty(Assert.IsType<FetchCommand>(CommandLine.Parse(["fetch"])).Patterns);
        var fetch = Assert.IsType<FetchCommand>(CommandLine.Parse(["fetch", "//...", "@json//:lib", "--locked"]));
        Assert.Equal(["//...", "@json//:lib"], fetch.Patterns);
        Assert.True(fetch.Locked);
    }

    [Theory]
    [InlineData(new[] { "portal-modules", "search", "json" }, "is not a command of tazel")]
    [InlineData(new[] { "portal-modules", "info", "json" }, "is not a command of tazel")]
    [InlineData(new[] { "build", "--exact" }, "--exact is not an option")]
    public void RefusesWhatIsWrong(string[] arguments, string message)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(arguments));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}

/// <summary>Tazel Portal Modules served from a directory by a server on this machine.</summary>
internal sealed class FakePortal : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;
    private int _asked;

    public FakePortal(string directory)
    {
        Directory = directory;
        var port = FreePort();
        Address = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(Address + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string Directory { get; }

    public string Address { get; }

    /// <summary>How many requests it had.</summary>
    public int Asked => _asked;

    /// <summary>Puts a module with this version and these dependencies on the portal.</summary>
    public void Push(string group, string module, string version, string build, params (string Group, string Module, string Version)[] dependencies) =>
        RegistryLayout.Push(Directory, group, module, version, build, dependencies);

    public void Dispose()
    {
        // A test stops the portal on purpose before its using does.
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        _listener.Close();
        _stop.Dispose();
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            Interlocked.Increment(ref _asked);
            // The portal serves the files of its own directory, found by listing it: what a request asks for is only
            // compared with them, never made into a path.
            var wanted = context.Request.Url!.AbsolutePath.TrimStart('/');
            var file = System.IO.Directory.EnumerateFiles(Directory, "*", SearchOption.AllDirectories)
                .FirstOrDefault(path => Path.GetRelativePath(Directory, path).Replace('\\', '/') == wanted);
            if (file is not null)
            {
                var bytes = await File.ReadAllBytesAsync(file);
                context.Response.StatusCode = 200;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            else
            {
                context.Response.StatusCode = 404;
            }

            context.Response.Close();
        }
    }
}

[Collection("environment")]
public sealed class PortalTests
{
    private const string Library = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.StaticLibrary("lib", new() { Visibility = Visibility.Public });
        """;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ResolvesFetchesAndVendorsModulesOfThePortal()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        portal.Push("com.example", "base", "1.2.0", Library);
        portal.Push("com.example", "json", "2.0.0", Library, ("com.example", "base", "1.2.0"));
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(
                    Module.From(new() { Group = "com.example", Name = "json", Version = "2.0.0" }),
                    Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0", Alias = "base" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@json//:lib\", \"@base//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);

        var workspace = await module.LoadAsync();
        // The highest version anything asks for: json asks for base 1.2.0.
        Assert.Equal(["com.example:base 1.2.0", "com.example:json 2.0.0"],
            workspace.PortalModules.Select(m => $"{m.Key} {m.Version}"));

        var (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status == 0, output);
        Assert.True(File.Exists(RegistryLayout.ArchivePath(Path.Combine(module.Root, "vendor"), "com.example", "json", "2.0.0")));

        // With vendor/ and no state, nothing is downloaded: the portal may be gone.
        System.IO.Directory.Delete(Path.Combine(module.Root, ".tazel"), recursive: true);
        portal.Dispose();
        (status, output) = await module.TazelAsync(".", "fetch");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 2 modules (2 of Tazel Portal Modules)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchWithPatternsFetchesOnlyWhatTheirTargetsNeed()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        portal.Push("com.example", "json", "2.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(
                    Module.From(new() { Group = "com.example", Name = "json", Version = "2.0.0" }),
                    Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\":parser\"] });\n" +
                "CC.StaticLibrary(\"parser\", new() { Depends = [\"@json//:lib\"] });\n")
            .Write("tools/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"tool\", new() { Depends = [\"@base//:lib\"] });\n");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);

        // //:app needs json through //:parser, and not base.
        var (status, output) = await module.TazelAsync(".", "fetch", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 1 module (1 of Tazel Portal Modules) and 0 plugins for 1 target; " +
            "1 module of Tazel Portal Modules not needed by them (com.example:base)", output, StringComparison.Ordinal);

        // A pattern of a module of Tazel Portal Modules fetches it.
        (status, output) = await module.TazelAsync(".", "fetch", "@base//...");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 1 module (1 of Tazel Portal Modules) and 0 plugins for 1 target; " +
            "1 module of Tazel Portal Modules not needed by them (com.example:json)", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "fetch", "//...");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 2 modules (2 of Tazel Portal Modules) and 0 plugins for 3 targets", output, StringComparison.Ordinal);
        Assert.DoesNotContain("not needed", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "fetch", "//nowhere/...");
        Assert.NotEqual(0, status);
        Assert.Contains("names no package", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildsResolveWithZ3KeepTheLockAndUpdateMovesIt()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        portal.Push("com.example", "base", "1.2.0", Library);
        portal.Push("com.example", "json", "2.0.0", Library, ("com.example", "base", "1.2.0"));
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "json", Version = "2.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@json//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);

        var workspace = await module.LoadAsync();
        Assert.Equal(["com.example:base 1.2.0", "com.example:json 2.0.0"], workspace.PortalModules.Select(m => $"{m.Key} {m.Version}"));
        var lockPath = Path.Combine(module.Root, Lock.Lockfile.FileName);
        var written = Lock.Lockfile.Read(lockPath);
        var json = written.Modules.Single(m => m.Key == "com.example:json");
        Assert.Equal("registry", json.SourceKind);
        Assert.Equal("portal-registry", json.Registry);
        Assert.Matches("^[0-9a-f]{64}$", json.ManifestSha256);
        var archive = RegistryLayout.ArchivePath(served.Root, "com.example", "json", "2.0.0");
        Assert.Equal(Archive.Sha256Sums.Sha256(archive), json.ArchiveSha256);

        // A newer base on the portal: builds keep what the lock says ...
        portal.Push("com.example", "base", "1.5.0", Library);
        workspace = await module.LoadAsync();
        Assert.Contains("com.example:base 1.2.0", workspace.PortalModules.Select(m => $"{m.Key} {m.Version}"));

        // ... and tazel update takes the newest version the requests allow (json asks for base 1.2.0 or later).
        var (status, output) = await module.TazelAsync(".", "update");
        Assert.True(status == 0, output);
        Assert.Equal("1.5.0", Lock.Lockfile.Read(lockPath).Modules.Single(m => m.Key == "com.example:base").Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnArchiveThatIsNotTheLockedOneIsRefused(bool vendored)
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@base//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);
        await module.LoadAsync();
        var locked = Lock.Lockfile.Read(Path.Combine(module.Root, Lock.Lockfile.FileName)).Modules.Single().ArchiveSha256;

        var vendor = Path.Combine(module.Root, "vendor");
        var kept = RegistryLayout.ArchivePath(vendor, "com.example", "base", "1.0.0");
        using var right = new TemporaryModule();
        CopyDirectory(Path.Combine(served.Root, "com.example"), Path.Combine(right.Root, "com.example"));

        // The registry has another archive for the same version now, and its manifest and its index fit it.
        portal.Push("com.example", "base", "1.0.0", Library + "\n// changed\n");
        Assert.NotEqual(locked, Archive.Sha256Sums.Sha256(RegistryLayout.ArchivePath(served.Root, "com.example", "base", "1.0.0")));

        // What is unpacked already is the locked one, and nothing is asked for it.
        await module.LoadAsync();
        System.IO.Directory.Delete(Path.Combine(module.Root, ".tazel"), recursive: true);
        if (vendored)
        {
            CopyDirectory(Path.Combine(served.Root, "com.example"), Path.Combine(vendor, "com.example"));
        }

        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("is not the one LOCK.sqlite3 has", error.Message, StringComparison.Ordinal);
        Assert.Contains(locked, error.Message, StringComparison.Ordinal);
        Assert.Contains(vendored ? "vendor/" : "the registry portal-registry", error.Message, StringComparison.Ordinal);
        Assert.False(System.IO.Directory.Exists(Path.Combine(module.Root, ".tazel", "downloads")));

        var (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status != 0, output);
        Assert.Contains("is not the one LOCK.sqlite3 has", output, StringComparison.Ordinal);
        Assert.Equal(vendored, File.Exists(kept));

        // With the right archive back in the registry, tazel vendor puts it in the place of the other.
        System.IO.Directory.Delete(Path.Combine(served.Root, "com.example"), recursive: true);
        CopyDirectory(Path.Combine(right.Root, "com.example"), Path.Combine(served.Root, "com.example"));
        (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status == 0, output);
        Assert.Contains("vendored com.example:base 1.0.0", output, StringComparison.Ordinal);
        Assert.Equal(locked, Archive.Sha256Sums.Sha256(kept));

        // It is a registry of its own: the same files as there.
        foreach (var file in System.IO.Directory.EnumerateFiles(served.Root, "*", SearchOption.AllDirectories))
        {
            Assert.Equal(await File.ReadAllBytesAsync(file, Cancel), await File.ReadAllBytesAsync(Path.Combine(vendor, Path.GetRelativePath(served.Root, file)), Cancel));
        }

        // A manifest that is gone or damaged is written again.
        var manifest = Path.Combine(Path.GetDirectoryName(kept)!, "manifest.json");
        await File.AppendAllTextAsync(manifest, " ", Cancel);
        error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("vendor/: ", error.Message, StringComparison.Ordinal);
        (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status == 0, output);
        Assert.DoesNotContain("vendored com.example", output, StringComparison.Ordinal);
        portal.Dispose();
        Assert.Single((await module.LoadAsync()).PortalModules);
    }

    [Fact]
    public async Task VendorWritesThroughNoLinkAndKeepsTheRegistryOfTheLock()
    {
        using var both = new TemporaryModule();
        RegistryLayout.Push(Path.Combine(both.Root, "second"), "com.example", "base", "1.0.0", Library);
        System.IO.Directory.CreateDirectory(Path.Combine(both.Root, "first"));
        both.Write("app/MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("app/BUILD.csx", "")
            .Write("app/tazel_registries.txt", "[first]\nMirror=../first\nPriority=9\n[second]\nMirror=../second\nPriority=8\n[portal-registry]\nEnabled=False\n");
        string? Registry() => Lock.Lockfile.Read(Path.Combine(both.Root, "app", Lock.Lockfile.FileName)).Modules.Single().Registry;

        if (!OperatingSystem.IsWindows())
        {
            var elsewhere = System.IO.Directory.CreateDirectory(Path.Combine(both.Root, "elsewhere")).FullName;
            System.IO.Directory.CreateDirectory(Path.Combine(both.Root, "app", "vendor"));
            var link = Path.Combine(both.Root, "app", "vendor", "com.example");
            System.IO.Directory.CreateSymbolicLink(link, elsewhere);
            var (refused, said) = await both.TazelAsync("app", "vendor");
            Assert.True(refused != 0, said);
            Assert.Contains("is a symbolic link", said, StringComparison.Ordinal);
            Assert.Empty(System.IO.Directory.EnumerateFileSystemEntries(elsewhere));
            System.IO.Directory.Delete(link);
        }

        var (status, output) = await both.TazelAsync("app", "vendor");
        Assert.True(status == 0, output);
        Assert.Equal("second", Registry());
        // Resolved again from vendor/, which does not say where it came from.
        (status, output) = await both.TazelAsync("app", "update");
        Assert.True(status == 0, output);
        Assert.Equal("second", Registry());
    }

    [Fact]
    public async Task AVersionThatIsNotVendoredComesFromTheRegistry()
    {
        using var both = new TemporaryModule();
        var registry = Path.Combine(both.Root, "registry");
        RegistryLayout.Push(registry, "com.example", "base", "1.0.0", Library);
        both.Write("app/MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("app/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@base//:lib\"] });")
            .Write("app/tazel_registries.txt", "[beside]\nMirror=../registry\nPriority=50\n[portal-registry]\nEnabled=False\n");
        var app = Path.Combine(both.Root, "app");
        var vendor = Path.Combine(app, "vendor");
        string Version() => Lock.Lockfile.Read(Path.Combine(app, Lock.Lockfile.FileName)).Modules.Single().Version;

        var (status, output) = await both.TazelAsync("app", "vendor");
        Assert.True(status == 0, output);
        Assert.Equal("1.0.0", Version());
        Assert.True(File.Exists(RegistryLayout.ArchivePath(vendor, "com.example", "base", "1.0.0")));

        // The index in vendor/ names 1.1.0 too, and its files are only in the registry.
        RegistryLayout.Push(registry, "com.example", "base", "1.1.0", Library);
        File.Copy(Path.Combine(registry, "com.example", "base", "index.json"), Path.Combine(vendor, "com.example", "base", "index.json"), overwrite: true);
        (status, output) = await both.TazelAsync("app", "update");
        Assert.True(status == 0, output);
        Assert.Equal("1.1.0", Version());
        (status, output) = await both.TazelAsync("app", "fetch");
        Assert.True(status == 0, output);

        // What a fetch that broke off left behind has no marker, and is unpacked again.
        var unpacked = System.IO.Directory.GetDirectories(Path.Combine(app, ".tazel", "external"), "*-1.1.0-*").Single();
        System.IO.Directory.Delete(unpacked, recursive: true);
        System.IO.Directory.CreateDirectory(unpacked);
        await File.WriteAllTextAsync(Path.Combine(unpacked, "half"), "", Cancel);
        (status, output) = await both.TazelAsync("app", "fetch");
        Assert.True(status == 0, output);
        Assert.False(File.Exists(Path.Combine(unpacked, "half")));

        using var registries = Portal.Registries.For(app, vendor, offline: false);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => registries.ManifestAsync("com.example", "base", NuGet.Versioning.NuGetVersion.Parse("9.0.0"), "beside", Cancel));
        Assert.Equal("the registry beside has no version 9.0.0 of com.example:base", error.Message);
        // Nothing is locked: what vendor/ has counts as from the first registry that is asked.
        Assert.Equal("beside", (await registries.IndexAsync("com.example", "base", null, null, Cancel))!.Value.From.Name);
        Assert.Equal("vendor/", (await registries.ManifestAsync("com.example", "base", NuGet.Versioning.NuGetVersion.Parse("1.0.0"), "beside", Cancel)).From.Name);
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(to, Path.GetRelativePath(from, file));
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    [Fact]
    public async Task ADirectoryBesideTheModuleIsARegistryWithoutANetwork()
    {
        using var both = new TemporaryModule();
        var registry = Path.Combine(both.Root, "registry");
        RegistryLayout.Push(registry, "com.example", "base", "1.0.0", Library);
        RegistryLayout.Push(registry, "com.example", "json", "2.0.0", Library, ("com.example", "base", "1.0.0"));
        both.Write("app/MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "json", Version = "2.0.0" }));
                """)
            .Write("app/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@json//:lib\"] });")
            .Write("app/tazel_registries.txt", "[beside]\nMirror=../registry\nPriority=50\n[portal-registry]\nEnabled=False\n");

        var (status, output) = await both.TazelAsync("app", "modules", "resolve", "--offline");
        Assert.True(status == 0, output);
        (status, output) = await both.TazelAsync("app", "fetch", "@json//...");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 1 module (1 of Tazel Portal Modules)", output, StringComparison.Ordinal);
        Assert.All(Lock.Lockfile.Read(Path.Combine(both.Root, "app", Lock.Lockfile.FileName)).Modules, module => Assert.Equal("beside", module.Registry));
    }

    [Fact]
    public async Task AModuleThatIsUnpackedIsNotDownloadedAgain()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@base//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);
        await module.LoadAsync();

        portal.Dispose();
        Assert.Single((await module.LoadAsync()).PortalModules);
    }

    [Fact]
    public async Task OneModuleUnderTwoNamesIsRefused()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

            dependencies = Dependencies.Define(
                Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0", Alias = "one" }),
                Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0", Alias = "two" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("is named twice", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestNoVersionMeetsIsAnErrorThatSaysSo()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

            dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "[2.0.0]" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("cannot be resolved", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(module.Root, Lock.Lockfile.FileName)));
    }

    [Theory]
    [InlineData("com.example", "..", "is not a valid module name")]
    [InlineData("../etc", "json", "is not a valid module group")]
    [InlineData("Com.Example", "json", "is not a valid module group")]
    public async Task ANameThatIsNotOneIsRefusedBeforeItBecomesAPath(string group, string name, string message)
    {
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + $$"""

            dependencies = Dependencies.Define(Module.From(new() { Group = "{{group}}", Name = "{{name}}", Version = "1.0.0" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", "http://127.0.0.1:9");
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AManifestThatNamesAPathIsRefused()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "json", "1.0.0", Library, ("com.example", "..", "1.0.0"));
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

            dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "json", Version = "1.0.0" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("com.example/json/index.json: '..' is not a valid module name", error.Message, StringComparison.Ordinal);
    }

}

/// <summary>Sets an environment variable for one test and puts it back.</summary>
internal sealed class EnvironmentVariable : IDisposable
{
    private readonly string _name;
    private readonly string? _old;

    public EnvironmentVariable(string name, string value)
    {
        _name = name;
        _old = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose() => Environment.SetEnvironmentVariable(_name, _old);
}

[CollectionDefinition("environment", DisableParallelization = true)]
public sealed class EnvironmentCollection;

public sealed class CoverageTests
{
    [Fact]
    public async Task WritesTheCoverageOfTheTests()
    {
        Assert.SkipWhen(Host.Which("clang") is null || Host.Which("llvm-profdata") is null || Host.Which("llvm-cov") is null,
            "clang, llvm-profdata and llvm-cov are not all on PATH");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + """

                toolchains = Toolchains.Define("//toolchains:clang");
                """)
            .Write("toolchains/BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                CC.Toolchain("clang", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { CCompiler = "clang", CppCompiler = "clang++", Archiver = "{{(Host.Which("llvm-ar") is null ? "ar" : "llvm-ar")}}" },
                });
                """)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("half_test", new() { Sources = ["half.c"] });
                """)
            .Write("half.c", "int half(int x) { if (x < 0) { return -1; } return x / 2; }\nint main(void) { return half(4) == 2 ? 0 : 1; }\n");
        var (status, output) = await module.TazelAsync(".", "coverage", "//...");
        Assert.True(status == 0, output);
        var lcov = await File.ReadAllTextAsync(Path.Combine(module.Root, ".tazel", "out", $"{Canonique.Tazel.Dsl.Common.Platforms.Name(Host.Platform)}-debug-coverage", "current", "coverage", "coverage.lcov"),
            TestContext.Current.CancellationToken);
        Assert.Contains("SF:", lcov, StringComparison.Ordinal);
        Assert.Contains("half.c", lcov, StringComparison.Ordinal);
        Assert.True(System.IO.Directory.Exists(System.IO.Directory.GetDirectories(Path.Combine(module.Root, ".tazel", "out"))
            .Single(d => d.EndsWith("-coverage", StringComparison.Ordinal))));
    }
}
